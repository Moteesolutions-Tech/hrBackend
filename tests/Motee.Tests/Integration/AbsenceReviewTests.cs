using Microsoft.Extensions.DependencyInjection;
using Motee.Application.Auth;
using Motee.Application.Employees;
using Motee.Application.Organisation;
using Motee.Application.Sickness;
using Motee.Domain.Authorization;
using Motee.Domain.Employees;
using Motee.Domain.Organisation;
using Motee.Domain.Sickness;
using Motee.Tests.Alerts;

namespace Motee.Tests.Integration;


[Collection(PostgresCollection.Name)]
public class AbsenceReviewTests(PostgresFixture fixture)
{
    private static readonly DateOnly Today = new(2026, 6, 30);

    private readonly MovableClock _clock = new(
        new DateTimeOffset(Today.ToDateTime(new TimeOnly(8, 0)), TimeSpan.Zero));

    private Guid _tenantId;
    private Guid _ownerUserId;
    private Guid _departmentId;
    private Guid _caraId;
    private Guid _bolaId;
    private Guid _deleId;

    // ── settings ────────────────────────────────────────────────────────────

    // The defaults the product has always used, now readable rather than
    // compiled in. A company that has never opened the screen must still get
    // the same numbers back, or a settings page would open blank and saving it
    // would silently change how every score is worked out.
    [SkippableFact]
    public async Task ACompanyStartsOnTheProductsOwnDefaults()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        SicknessSettingsDto settings = await Settings(provider).SettingsAsync();

        Assert.Equal(52, settings.Bradford.WindowWeeks);
        Assert.True(settings.Bradford.MergeAcrossNonWorkingDays);
        Assert.True(settings.Bradford.HalfDaysAsHalf);
        Assert.True(settings.Bradford.HonourExclusions);
        Assert.Equal(28, settings.LongTermDays);
        Assert.Equal(28, settings.OhTriggerDays);

        Assert.Equal(
            ["0–49", "50–199", "200–399", "400+"],
            settings.Bradford.Thresholds.Select(threshold => threshold.Label));
    }

    [SkippableFact]
    public async Task TheSettingsAreSavedAndReadBack()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        SicknessSettingsResult saved = await Settings(provider).SaveSettingsAsync(
            Defaults() with { LongTermDays = 21, OhTriggerDays = 14 });

        Assert.True(saved.Succeeded, saved.Refusal.ToString());

        SicknessSettingsDto settings = await Settings(provider).SettingsAsync();

        Assert.Equal(21, settings.LongTermDays);
        Assert.Equal(14, settings.OhTriggerDays);
    }

    // The thing the settings exist for. A company that runs a 26-week window
    // scores the same absences differently, and until now could not say so.
    [SkippableFact]
    public async Task TheBradfordWindowTheCompanySetIsTheWindowTheScoreUses()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        // Two spells: one last month, one nine months ago. A 52-week window
        // counts both; a 26-week window counts only the recent one.
        await AbsenceAsync(provider, "2026-06-01", "2026-06-03");
        await AbsenceAsync(provider, "2025-10-01", "2025-10-03");

        BradfordDto full = await Sickness(provider).BradfordAsync(_bolaId, Viewer.Everything);

        await Settings(provider).SaveSettingsAsync(
            Defaults() with { Bradford = Defaults().Bradford with { WindowWeeks = 26 } });

        BradfordDto narrowed = await Sickness(provider)
            .BradfordAsync(_bolaId, Viewer.Everything);

        Assert.Equal(2, full.Episodes.Count);
        Assert.Single(narrowed.Episodes);
        Assert.True(narrowed.Score < full.Score, $"{narrowed.Score} should be under {full.Score}");
    }

    [SkippableFact]
    public async Task TheCompanysOwnThresholdsDecideWhatTheScoreMeans()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        // Two spells of three days: 2² × 6 = 24. Under the default bands that
        // is Monitor; a company that sets its first band at 10 calls it a
        // manager review.
        await AbsenceAsync(provider, "2026-06-01", "2026-06-03");
        await AbsenceAsync(provider, "2026-05-05", "2026-05-07");

        Assert.Equal(
            BradfordAction.Monitor,
            (await Sickness(provider).BradfordAsync(_bolaId, Viewer.Everything)).Action);

        await Settings(provider).SaveSettingsAsync(Defaults() with
        {
            Bradford = Defaults().Bradford with
            {
                Thresholds =
                [
                    new() { Min = 0, Label = "Fine", Action = BradfordAction.Monitor },
                    new() { Min = 10, Label = "Watch", Action = BradfordAction.ManagerReview },
                ],
            },
        });

        BradfordDto scored = await Sickness(provider).BradfordAsync(_bolaId, Viewer.Everything);

        Assert.Equal(BradfordAction.ManagerReview, scored.Action);
        Assert.Equal("Watch", scored.Band);
    }

    [SkippableTheory]
    [InlineData(0)]
    [InlineData(521)]
    public async Task AWindowThatIsNotWeeksOfAYearOrTwoIsRefused(int weeks)
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        SicknessSettingsResult saved = await Settings(provider).SaveSettingsAsync(
            Defaults() with { Bradford = Defaults().Bradford with { WindowWeeks = weeks } });

        Assert.False(saved.Succeeded);
        Assert.Equal(SicknessSettingsRefusal.WindowOutOfRange, saved.Refusal);
    }

    [SkippableFact]
    public async Task SettingsWithNoThresholdsAtAllAreRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        SicknessSettingsResult saved = await Settings(provider).SaveSettingsAsync(
            Defaults() with { Bradford = Defaults().Bradford with { Thresholds = [] } });

        Assert.False(saved.Succeeded);
        Assert.Equal(SicknessSettingsRefusal.ThresholdsRequired, saved.Refusal);
    }

    // The lowest band has to start at nought, or a score below the first
    // threshold would have no band and the screen would show nothing beside it.
    [SkippableFact]
    public async Task TheLowestThresholdMustStartAtNought()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        SicknessSettingsResult saved = await Settings(provider).SaveSettingsAsync(
            Defaults() with
            {
                Bradford = Defaults().Bradford with
                {
                    Thresholds =
                    [
                        new() { Min = 50, Label = "Watch", Action = BradfordAction.ManagerReview },
                    ],
                },
            });

        Assert.False(saved.Succeeded);
        Assert.Equal(SicknessSettingsRefusal.LowestThresholdMustBeZero, saved.Refusal);
    }

    [SkippableFact]
    public async Task TwoThresholdsCannotStartAtTheSameScore()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        SicknessSettingsResult saved = await Settings(provider).SaveSettingsAsync(
            Defaults() with
            {
                Bradford = Defaults().Bradford with
                {
                    Thresholds =
                    [
                        new() { Min = 0, Label = "Fine", Action = BradfordAction.Monitor },
                        new() { Min = 0, Label = "Also fine", Action = BradfordAction.ManagerReview },
                    ],
                },
            });

        Assert.False(saved.Succeeded);
        Assert.Equal(SicknessSettingsRefusal.DuplicateThreshold, saved.Refusal);
    }

    [SkippableFact]
    public async Task ADayCountBelowOneIsRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        SicknessSettingsResult saved = await Settings(provider).SaveSettingsAsync(
            Defaults() with { LongTermDays = 0 });

        Assert.False(saved.Succeeded);
        Assert.Equal(SicknessSettingsRefusal.DayCountOutOfRange, saved.Refusal);
    }

    [SkippableFact]
    public async Task OneCompanysSettingsAreNotAnothers()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        await Settings(provider).SaveSettingsAsync(Defaults() with { LongTermDays = 21 });

        RegisterTenantResult other = await fixture.RegisterAsync(new RegisterTenantRequest
        {
            FirstName = "Owner",
            LastName = "Bello",
            Email = "owner@other.com",
            CompanyName = "Other Limited",
            Password = "correct-horse",
            CountryCode = "NG",
        });

        Assert.True(other.Succeeded, string.Join("; ", other.Errors));

        provider.GetRequiredService<PostgresFixture.MutableTenant>().TenantId = other.TenantId;

        Assert.Equal(28, (await Settings(provider).SettingsAsync()).LongTermDays);
    }

    // ── review cases ────────────────────────────────────────────────────────

    [SkippableFact]
    public async Task ACompanyStartsWithNoReviewCases()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        Assert.Empty(await Reviews(provider).ListAsync(new AbsenceReviewQuery(), Viewer.Everything));
    }

    // Reported as B20. EmployeeReach counts somebody as one of their own direct reports,
    // so a manager was within reach of themselves: they could open a review into their own
    // absence, record its outcome, and close it. An attendance review is a conversation
    // about somebody held by somebody else, and a case whose subject and reviewer are the
    // same person is not a review of anything.
    [SkippableFact]
    public async Task AManagerCannotOpenAReviewIntoTheirOwnAbsence()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        AbsenceReviewResult opened = await Reviews(provider).OpenAsync(
            new AbsenceReviewRequest
            {
                EmployeeId = _bolaId,
                Trigger = ReviewTrigger.BradfordThreshold,
            },
            Viewer.Of(new DataScope { Kind = DataScopeKind.DirectReports }, _bolaId));

        Assert.Equal(AbsenceReviewRefusal.TheirOwnCase, opened.Refusal);
        Assert.Empty(await Reviews(provider).ListAsync(
            new AbsenceReviewQuery(), Viewer.Everything));
    }

    // Opening is refused above; without this, a case opened by somebody else could still
    // be closed by its own subject, with their own outcome written on it.
    [SkippableFact]
    public async Task AManagerCannotCloseAReviewIntoTheirOwnAbsence()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        AbsenceReviewResult opened = await Reviews(provider).OpenAsync(
            new AbsenceReviewRequest
            {
                EmployeeId = _bolaId,
                Trigger = ReviewTrigger.BradfordThreshold,
            },
            Viewer.Everything);

        Assert.True(opened.Succeeded, $"{opened.Outcome} / {opened.Refusal}");

        AbsenceReviewResult closed = await Reviews(provider).UpdateAsync(
            opened.Review!.Id,
            new AbsenceReviewUpdate
            {
                Status = ReviewCaseStatus.Closed,
                Outcome = ReviewOutcome.NoAction,
            },
            Viewer.Of(new DataScope { Kind = DataScopeKind.DirectReports }, _bolaId));

        Assert.Equal(AbsenceReviewRefusal.TheirOwnCase, closed.Refusal);
    }

    // The exception, and the reason the rule is written against company-wide reach: HR
    // acts on everybody and themselves with them, and a one-officer company would
    // otherwise have no way to record a case about that officer at all.
    [SkippableFact]
    public async Task SomebodyWhoReachesTheWholeCompanyCanOpenTheirOwnCase()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        AbsenceReviewResult opened = await Reviews(provider).OpenAsync(
            new AbsenceReviewRequest
            {
                EmployeeId = _bolaId,
                Trigger = ReviewTrigger.BradfordThreshold,
            },
            Viewer.Of(DataScope.Everything, _bolaId));

        Assert.True(opened.Succeeded, $"{opened.Outcome} / {opened.Refusal}");
    }

    [SkippableFact]
    public async Task ACaseIsOpenedAgainstAnEmployee()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        Guid absenceId = (await AbsenceAsync(provider, "2026-06-01", "2026-06-03")).Id;

        AbsenceReviewResult opened = await Reviews(provider).OpenAsync(new AbsenceReviewRequest
        {
            EmployeeId = _bolaId,
            Trigger = ReviewTrigger.BradfordThreshold,
            ScoreAtOpen = 240m,
            Action = BradfordAction.FormalReview,
            DueDate = new DateOnly(2026, 7, 14),
            RecordIds = [absenceId],
        },
        Viewer.Everything);

        Assert.True(opened.Succeeded, $"{opened.Outcome} / {opened.Refusal}");

        AbsenceReviewDto review = Assert.Single(
            await Reviews(provider).ListAsync(new AbsenceReviewQuery(), Viewer.Everything));

        Assert.Equal(_bolaId, review.EmployeeId);
        Assert.Equal("Bola Okafor", review.EmployeeName);
        Assert.Equal(ReviewTrigger.BradfordThreshold, review.Trigger);
        Assert.Equal(240m, review.ScoreAtOpen);
        Assert.Equal(BradfordAction.FormalReview, review.Action);
        Assert.Equal(new DateOnly(2026, 7, 14), review.DueDate);
        Assert.Equal([absenceId], review.RecordIds);

        // A new case is open, nothing is decided, and nothing has been
        // considered yet.
        Assert.Equal(ReviewCaseStatus.Open, review.Status);
        Assert.Null(review.Outcome);
        Assert.False(review.Considerations.Disability);
    }

    [SkippableFact]
    public async Task ACaseRecordsWhenItWasOpenedAndWhoOwnsIt()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        AbsenceReviewDto review = (await OpenAsync(provider)).Review!;

        Assert.Equal(_clock.GetUtcNow(), review.OpenedAt);
        Assert.Equal("Ada Okafor", review.Owner);
    }

    [SkippableFact]
    public async Task ACaseCannotBeOpenedAgainstSomebodyWhoIsNotThere()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        AbsenceReviewResult opened = await Reviews(provider).OpenAsync(
            Request() with { EmployeeId = Guid.NewGuid() }, Viewer.Everything);

        Assert.False(opened.Succeeded);
        Assert.Equal(AbsenceReviewOutcome.EmployeeNotFound, opened.Outcome);
    }

    // The absences a case cites have to be that person's. A case about Bola
    // carrying Dele's absence would put Dele's dates on Bola's file.
    [SkippableFact]
    public async Task ACaseCannotCiteSomebodyElsesAbsence()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        Guid theirs = (await AbsenceAsync(provider, "2026-06-01", "2026-06-03", _deleId)).Id;

        AbsenceReviewResult opened = await Reviews(provider).OpenAsync(
            Request() with { RecordIds = [theirs] }, Viewer.Everything);

        Assert.False(opened.Succeeded);
        Assert.Equal(AbsenceReviewRefusal.RecordIsNotTheirs, opened.Refusal);
    }

    // One live case per person. Two open cases is two HR officers writing up
    // the same conversation, and no way to say which outcome counts.
    [SkippableFact]
    public async Task OnlyOneCaseCanBeOpenForOnePersonAtATime()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        Assert.True((await OpenAsync(provider)).Succeeded);

        AbsenceReviewResult second = await Reviews(provider).OpenAsync(Request(), Viewer.Everything);

        Assert.False(second.Succeeded);
        Assert.Equal(AbsenceReviewRefusal.AlreadyUnderReview, second.Refusal);
    }

    [SkippableFact]
    public async Task ANewCaseCanBeOpenedOnceTheLastOneIsClosed()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        Guid first = (await OpenAsync(provider)).Review!.Id;

        await Reviews(provider).UpdateAsync(
            first,
            new AbsenceReviewUpdate
            {
                Status = ReviewCaseStatus.Closed,
                Outcome = ReviewOutcome.NoAction,
            },
            Viewer.Everything);

        Assert.True((await Reviews(provider).OpenAsync(Request(), Viewer.Everything)).Succeeded);
    }

    [SkippableFact]
    public async Task ACaseMovesIntoReviewAndRecordsWhatWasConsidered()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = (await OpenAsync(provider)).Review!.Id;

        AbsenceReviewResult updated = await Reviews(provider).UpdateAsync(
            id,
            new AbsenceReviewUpdate
            {
                Status = ReviewCaseStatus.InReview,
                Considerations = new ReviewConsiderations
                {
                    Disability = true,
                    Pregnancy = true,
                },
            },
            Viewer.Everything);

        Assert.True(updated.Succeeded, $"{updated.Outcome} / {updated.Refusal}");
        Assert.Equal(ReviewCaseStatus.InReview, updated.Review!.Status);
        Assert.True(updated.Review.Considerations.Disability);
        Assert.True(updated.Review.Considerations.Pregnancy);
        Assert.False(updated.Review.Considerations.Adjustments);
    }

    [SkippableFact]
    public async Task ClosingACaseRecordsTheOutcomeAndWhoClosedIt()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = (await OpenAsync(provider)).Review!.Id;

        _clock.Advance(TimeSpan.FromDays(3));

        AbsenceReviewResult closed = await Reviews(provider).UpdateAsync(
            id,
            new AbsenceReviewUpdate
            {
                Status = ReviewCaseStatus.Closed,
                Outcome = ReviewOutcome.SupportPlan,
                OutcomeNotes = "Phased return agreed, reviewed in a month.",
            },
            Viewer.Everything);

        Assert.True(closed.Succeeded, $"{closed.Outcome} / {closed.Refusal}");
        Assert.Equal(ReviewOutcome.SupportPlan, closed.Review!.Outcome);
        Assert.Equal("Phased return agreed, reviewed in a month.", closed.Review.OutcomeNotes);
        Assert.Equal("Ada Okafor", closed.Review.ClosedBy);
        Assert.Equal(_clock.GetUtcNow(), closed.Review.ClosedAt);
    }

    // A case closed with nothing decided is a case nobody can account for.
    [SkippableFact]
    public async Task ACaseCannotBeClosedWithoutAnOutcome()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = (await OpenAsync(provider)).Review!.Id;

        AbsenceReviewResult closed = await Reviews(provider).UpdateAsync(
            id,
            new AbsenceReviewUpdate { Status = ReviewCaseStatus.Closed },
            Viewer.Everything);

        Assert.False(closed.Succeeded);
        Assert.Equal(AbsenceReviewRefusal.OutcomeRequiredToClose, closed.Refusal);
    }

    // The safeguard. A formal attendance meeting is the outcome with
    // consequences attached, and a Bradford score counts disability-related
    // absence like any other — so HR has to have confirmed they looked at the
    // four things before the product will record one.
    [SkippableFact]
    public async Task AFormalMeetingIsRefusedUntilEverythingHasBeenConsidered()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = (await OpenAsync(provider)).Review!.Id;

        AbsenceReviewResult closed = await Reviews(provider).UpdateAsync(
            id,
            new AbsenceReviewUpdate
            {
                Status = ReviewCaseStatus.Closed,
                Outcome = ReviewOutcome.FormalAttendanceMeeting,
                Considerations = new ReviewConsiderations
                {
                    Disability = true,
                    Pregnancy = true,
                    Adjustments = true,

                    // Not confirmed.
                },
            },
            Viewer.Everything);

        Assert.False(closed.Succeeded);
        Assert.Equal(AbsenceReviewRefusal.ConsiderationsIncomplete, closed.Refusal);
    }

    [SkippableFact]
    public async Task AFormalMeetingIsAllowedOnceEverythingHasBeenConsidered()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = (await OpenAsync(provider)).Review!.Id;

        AbsenceReviewResult closed = await Reviews(provider).UpdateAsync(
            id,
            new AbsenceReviewUpdate
            {
                Status = ReviewCaseStatus.Closed,
                Outcome = ReviewOutcome.FormalAttendanceMeeting,
                Considerations = Considered(),
            },
            Viewer.Everything);

        Assert.True(closed.Succeeded, $"{closed.Outcome} / {closed.Refusal}");
    }

    // The other outcomes are not sanctions, so they are not held behind the
    // four checks. Requiring them to close a case as "no action needed" would
    // mean the only way to leave somebody alone was to tick four boxes first.
    [SkippableFact]
    public async Task NoActionDoesNotNeedTheFourChecks()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = (await OpenAsync(provider)).Review!.Id;

        AbsenceReviewResult closed = await Reviews(provider).UpdateAsync(
            id,
            new AbsenceReviewUpdate
            {
                Status = ReviewCaseStatus.Closed,
                Outcome = ReviewOutcome.NoAction,
            },
            Viewer.Everything);

        Assert.True(closed.Succeeded, $"{closed.Outcome} / {closed.Refusal}");
    }

    [SkippableFact]
    public async Task AClosedCaseIsNotEditedFurther()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = (await OpenAsync(provider)).Review!.Id;

        await Reviews(provider).UpdateAsync(
            id,
            new AbsenceReviewUpdate
            {
                Status = ReviewCaseStatus.Closed,
                Outcome = ReviewOutcome.NoAction,
            },
            Viewer.Everything);

        AbsenceReviewResult again = await Reviews(provider).UpdateAsync(
            id,
            new AbsenceReviewUpdate { OutcomeNotes = "Actually, something else." },
            Viewer.Everything);

        Assert.False(again.Succeeded);
        Assert.Equal(AbsenceReviewRefusal.AlreadyClosed, again.Refusal);
    }

    [SkippableFact]
    public async Task UpdatingACaseThatIsNotThereIsRefused()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        AbsenceReviewResult updated = await Reviews(provider).UpdateAsync(
            Guid.NewGuid(),
            new AbsenceReviewUpdate { OutcomeNotes = "..." },
            Viewer.Everything);

        Assert.False(updated.Succeeded);
        Assert.Equal(AbsenceReviewOutcome.NotFound, updated.Outcome);
    }

    [SkippableFact]
    public async Task TheListCanBeNarrowedToOpenCases()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = (await OpenAsync(provider)).Review!.Id;

        await Reviews(provider).UpdateAsync(
            id,
            new AbsenceReviewUpdate
            {
                Status = ReviewCaseStatus.Closed,
                Outcome = ReviewOutcome.NoAction,
            },
            Viewer.Everything);

        Assert.True((await Reviews(provider).OpenAsync(
            Request() with { EmployeeId = _deleId, RecordIds = [] },
            Viewer.Everything)).Succeeded);

        IReadOnlyList<AbsenceReviewDto> open = await Reviews(provider)
            .ListAsync(
                new AbsenceReviewQuery { Status = ReviewCaseStatus.Open }, Viewer.Everything);

        Assert.Equal(_deleId, Assert.Single(open).EmployeeId);
        Assert.Equal(2, (await Reviews(provider).ListAsync(new AbsenceReviewQuery(), Viewer.Everything)).Count);
    }

    [SkippableFact]
    public async Task TheListCanBeNarrowedToOnePerson()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        await OpenAsync(provider);

        Assert.True((await Reviews(provider).OpenAsync(
            Request() with { EmployeeId = _deleId, RecordIds = [] },
            Viewer.Everything)).Succeeded);

        IReadOnlyList<AbsenceReviewDto> theirs = await Reviews(provider)
            .ListAsync(new AbsenceReviewQuery { EmployeeId = _deleId }, Viewer.Everything);

        Assert.Equal(_deleId, Assert.Single(theirs).EmployeeId);
    }

    [SkippableFact]
    public async Task OneCompanysCasesAreNotAnothers()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        await OpenAsync(provider);

        RegisterTenantResult other = await fixture.RegisterAsync(new RegisterTenantRequest
        {
            FirstName = "Owner",
            LastName = "Bello",
            Email = "owner@other.com",
            CompanyName = "Other Limited",
            Password = "correct-horse",
            CountryCode = "NG",
        });

        Assert.True(other.Succeeded, string.Join("; ", other.Errors));

        provider.GetRequiredService<PostgresFixture.MutableTenant>().TenantId = other.TenantId;

        Assert.Empty(await Reviews(provider).ListAsync(new AbsenceReviewQuery(), Viewer.Everything));
    }

    // ── reach ───────────────────────────────────────────────────────────────
    //
    // A case names a person, a score, an outcome and whether disability was a factor.
    // The sickness register itself narrows, so these have to as well — a line manager
    // who may see that their team is off must not be able to read the whole company's
    // attendance cases by sending no filter.

    [SkippableFact]
    public async Task SomebodyWhoReachesNobodySeesNoCases()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        Assert.True((await OpenAsync(provider)).Succeeded);

        Assert.Empty(await Reviews(provider).ListAsync(new AbsenceReviewQuery(), Viewer.Nobody));
    }

    [SkippableFact]
    public async Task AManagerSeesTheirOwnTeamsCasesAndNobodyElses()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        Assert.True((await OpenAsync(provider)).Succeeded);

        Assert.True((await Reviews(provider).OpenAsync(
            Request() with { EmployeeId = _deleId, RecordIds = [] },
            Viewer.Everything)).Succeeded);

        IReadOnlyList<AbsenceReviewDto> theirs = await Reviews(provider).ListAsync(
            new AbsenceReviewQuery(), Manager(_caraId));

        Assert.Equal(_bolaId, Assert.Single(theirs).EmployeeId);
    }

    // Naming somebody out of reach reads as not working here, not as a refusal.
    [SkippableFact]
    public async Task ACaseCannotBeOpenedAgainstSomebodyOutOfReach()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        AbsenceReviewResult opened = await Reviews(provider).OpenAsync(
            Request() with { EmployeeId = _deleId, RecordIds = [] },
            Viewer.Themselves(_bolaId));

        Assert.False(opened.Succeeded);
        Assert.Equal(AbsenceReviewOutcome.EmployeeNotFound, opened.Outcome);
    }

    [SkippableFact]
    public async Task ACaseOutOfReachCannotBeEdited()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        Guid id = (await OpenAsync(provider)).Review!.Id;

        AbsenceReviewResult updated = await Reviews(provider).UpdateAsync(
            id,
            new AbsenceReviewUpdate { OutcomeNotes = "Reading somebody else's case." },
            Viewer.Themselves(_deleId));

        Assert.False(updated.Succeeded);
        Assert.Equal(AbsenceReviewOutcome.NotFound, updated.Outcome);
    }

    // The one-live-case rule is checked without the narrowing. An open case belonging to
    // somebody the caller cannot see is still an open case, and answering "no case here"
    // would let a second one be opened.
    //
    // Asked as Bola's manager rather than as Bola. It used to be asked as Bola — the only
    // caller who reaches an employee without reaching their case, because Self sees its
    // own record — and B20 now refuses that earlier, with TheirOwnCase. What is left to
    // hold here is that a narrow grant still meets the duplicate rule rather than quietly
    // opening a second case, which is the half of this that could go wrong in practice.
    [SkippableFact]
    public async Task ASecondCaseIsStillRefusedForANarrowlyScopedCaller()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        await using ServiceProvider provider = await ArrangeAsync();

        Assert.True((await OpenAsync(provider)).Succeeded);

        AbsenceReviewResult second = await Reviews(provider).OpenAsync(
            Request(),
            Viewer.Of(new DataScope { Kind = DataScopeKind.DirectReports }, _caraId));

        Assert.False(second.Succeeded);
        Assert.Equal(AbsenceReviewRefusal.AlreadyUnderReview, second.Refusal);
    }

    // ── helpers ─────────────────────────────────────────────────────────────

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

        // Bola reports to Cara. Dele does not, which is what the reach tests turn on.
        _caraId = await HireAsync(provider, "Cara", _departmentId);
        _bolaId = await HireAsync(provider, "Bola", _departmentId, managerId: _caraId);
        _deleId = await HireAsync(provider, "Dele", _departmentId);

        return provider;
    }

    private static Viewer Manager(Guid employeeId) =>
        Viewer.Of(new DataScope { Kind = DataScopeKind.DirectReports }, employeeId);

    private static async Task<Guid> HireAsync(
        ServiceProvider provider, string first, Guid departmentId, Guid? managerId = null) =>
        (await Resolve<IEmployeeService>(provider).CreateAsync(new EmployeeRequest
        {
            FirstName = first,
            LastName = "Okafor",
            Email = $"{first.ToLowerInvariant()}@acme.com",
            Phone = "08012345678",
            JobTitle = "Engineer",
            DepartmentId = departmentId,
            ManagerId = managerId,
            EmploymentType = EmploymentType.FullTime,
            Status = EmployeeStatus.Active,
            StartDate = new DateOnly(2022, 1, 10),
        })).Employee!.Id;

    private static T Resolve<T>(ServiceProvider provider) where T : notnull =>
        provider.CreateScope().ServiceProvider.GetRequiredService<T>();

    private static ISicknessService Sickness(ServiceProvider provider) =>
        Resolve<ISicknessService>(provider);

    private static IAbsenceReviewService Reviews(ServiceProvider provider) =>
        Resolve<IAbsenceReviewService>(provider);

    private static ISicknessSettingsService Settings(ServiceProvider provider) =>
        Resolve<ISicknessSettingsService>(provider);

    private static SicknessSettingsDto Defaults() => new()
    {
        Bradford = new BradfordSettingsDto
        {
            WindowWeeks = 52,
            MergeAcrossNonWorkingDays = true,
            HalfDaysAsHalf = true,
            HonourExclusions = true,
            Thresholds =
            [
                new() { Min = 0, Label = "0–49", Action = BradfordAction.Monitor },
                new() { Min = 50, Label = "50–199", Action = BradfordAction.ManagerReview },
                new() { Min = 200, Label = "200–399", Action = BradfordAction.FormalReview },
                new() { Min = 400, Label = "400+", Action = BradfordAction.SeniorHrReview },
            ],
        },
        LongTermDays = 28,
        OhTriggerDays = 28,
        RetentionMonths = 72,
    };

    private static ReviewConsiderations Considered() => new()
    {
        Disability = true,
        Pregnancy = true,
        Adjustments = true,
        OtherCircumstances = true,
    };

    private AbsenceReviewRequest Request() => new()
    {
        EmployeeId = _bolaId,
        Trigger = ReviewTrigger.BradfordThreshold,
        ScoreAtOpen = 240m,
        Action = BradfordAction.FormalReview,
    };

    private Task<AbsenceReviewResult> OpenAsync(ServiceProvider provider) =>
        Reviews(provider).OpenAsync(Request(), Viewer.Everything);

    private async Task<SicknessRecordDto> AbsenceAsync(
        ServiceProvider provider, string start, string end, Guid? employeeId = null)
    {
        SicknessResult result = await Sickness(provider).ReportAsync(new SicknessRequest
        {
            EmployeeId = employeeId ?? _bolaId,
            Kind = SicknessKind.Sickness,
            StartDate = DateOnly.Parse(start),
            EndDate = DateOnly.Parse(end),
            Reason = SicknessReason.ColdOrFlu,
            ReasonDetail = "Streaming cold",
            Source = SicknessSource.Hr,
        });

        Assert.True(result.Succeeded, result.Outcome.ToString());

        return result.Record!;
    }
}
