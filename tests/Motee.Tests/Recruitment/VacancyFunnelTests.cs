using Motee.Domain.Recruitment;

namespace Motee.Tests.Recruitment;

// The funnel and the clock on a hire.
//
// Two figures the hiring screens drew themselves and got wrong in the same way: the
// funnel was built from the board's own columns, so a role with its one candidate at
// Offer reported that it had interviewed nobody, and "days to fill" did not exist at all.
//
// The funnel is derivable without a stage history only because of a decision made
// elsewhere: rejection is a status and not a stage, so a rejected candidate keeps the
// stage they got to. These tests pin that the derivation leans on it correctly.
//
// Written before the rules.
public class VacancyFunnelTests
{
    private static readonly DateTimeOffset Raised =
        new(2026, 3, 2, 9, 0, 0, TimeSpan.Zero);

    private static Candidate At(
        CandidateStage stage,
        CandidateStatus status = CandidateStatus.Active) => new()
        {
            Id = Guid.NewGuid(),
            FirstName = "Chidi",
            LastName = "Eze",
            Email = "chidi@example.com",
            Stage = stage,
            Status = status,
        };

    private static Vacancy Role(
        DateTimeOffset? published = null,
        DateTimeOffset? closed = null) => new()
        {
            Id = Guid.NewGuid(),
            PositionTitle = "Senior Engineer",
            CreatedAt = Raised,
            PublishedAt = published,
            ClosedAt = closed,
        };

    private static CandidateOffer Offer(
        DateTimeOffset sentAt,
        OfferStatus status = OfferStatus.Sent,
        DateTimeOffset? respondedAt = null) => new()
        {
            Id = Guid.NewGuid(),
            CandidateId = Guid.NewGuid(),
            Status = status,
            SentAt = sentAt,
            RespondedAt = respondedAt,
        };

    private static readonly IReadOnlyList<CandidateStage> EveryStage =
        RecruitmentPipeline.StagesFor(RecruitmentPipeline.Order);

    // ── the funnel ──────────────────────────────────────────────────────────

    // The whole point. One candidate sitting at Offer means the Interview column is
    // empty and the Interview step of the funnel is not: they went through it.
    [Fact]
    public void SomebodyAtTheOfferStageHasReachedEveryStepBeforeIt()
    {
        IReadOnlyDictionary<CandidateStage, int> reached =
            RecruitmentPipeline.Reached(EveryStage, [At(CandidateStage.Offer)]);

        Assert.Equal(1, reached[CandidateStage.Applicants]);
        Assert.Equal(1, reached[CandidateStage.Interview]);
        Assert.Equal(1, reached[CandidateStage.Interviewed]);
        Assert.Equal(1, reached[CandidateStage.Offer]);
        Assert.Equal(0, reached[CandidateStage.Hired]);
    }

    [Fact]
    public void TheFirstStepIsEverybodyWhoApplied()
    {
        IReadOnlyDictionary<CandidateStage, int> reached = RecruitmentPipeline.Reached(
            EveryStage,
            [
                At(CandidateStage.Applicants),
                At(CandidateStage.Interview),
                At(CandidateStage.Hired),
            ]);

        Assert.Equal(3, reached[CandidateStage.Applicants]);
    }

    // Each step contains the ones after it, so a client drawing bands subtracts.
    [Fact]
    public void EachStepIsNeverLargerThanTheOneBeforeIt()
    {
        IReadOnlyDictionary<CandidateStage, int> reached = RecruitmentPipeline.Reached(
            EveryStage,
            [
                At(CandidateStage.Applicants),
                At(CandidateStage.Applicants),
                At(CandidateStage.Interview),
                At(CandidateStage.Interviewed),
                At(CandidateStage.Offer),
                At(CandidateStage.Hired),
            ]);

        int[] steps = [.. EveryStage.Select(stage => reached[stage])];

        Assert.Equal([6, 4, 3, 2, 1], steps);
    }

    // The reason this works without a stage history: a rejected candidate keeps the
    // stage they got to, so "rejected at offer" and "rejected on sight" stay apart and
    // the funnel can tell where people fell out.
    [Fact]
    public void SomebodyRejectedStillCountsAtEveryStepTheyGotThrough()
    {
        IReadOnlyDictionary<CandidateStage, int> reached = RecruitmentPipeline.Reached(
            EveryStage,
            [
                At(CandidateStage.Offer, CandidateStatus.Rejected),
                At(CandidateStage.Applicants, CandidateStatus.Rejected),
            ]);

        Assert.Equal(2, reached[CandidateStage.Applicants]);
        Assert.Equal(1, reached[CandidateStage.Interview]);
        Assert.Equal(1, reached[CandidateStage.Offer]);
    }

    [Fact]
    public void SomebodyWhoPulledOutIsCountedTheSameWay()
    {
        IReadOnlyDictionary<CandidateStage, int> reached = RecruitmentPipeline.Reached(
            EveryStage,
            [At(CandidateStage.Interviewed, CandidateStatus.Withdrawn)]);

        Assert.Equal(1, reached[CandidateStage.Interviewed]);
        Assert.Equal(0, reached[CandidateStage.Offer]);
    }

    // Only the steps the role runs. A stage switched off is not one anybody dropped out
    // at, and a funnel that shows it reports a rejection that never happened.
    [Fact]
    public void AStageTheRoleDoesNotRunIsNotAStepInItsFunnel()
    {
        IReadOnlyList<CandidateStage> stages = RecruitmentPipeline.StagesFor(
            [CandidateStage.Applicants, CandidateStage.Offer, CandidateStage.Hired]);

        IReadOnlyDictionary<CandidateStage, int> reached =
            RecruitmentPipeline.Reached(stages, [At(CandidateStage.Offer)]);

        Assert.Equal(
            [CandidateStage.Applicants, CandidateStage.Offer, CandidateStage.Hired],
            [.. reached.Keys]);

        Assert.DoesNotContain(CandidateStage.Interview, reached.Keys);
    }

    // Somebody left at a stage the role has since switched off is ranked against the
    // canonical order, so they stay in the funnel rather than falling out of it.
    [Fact]
    public void SomebodyAtAStageSinceSwitchedOffStillCountsTowardsWhatTheyArePast()
    {
        IReadOnlyList<CandidateStage> stages = RecruitmentPipeline.StagesFor(
            [CandidateStage.Applicants, CandidateStage.Offer, CandidateStage.Hired]);

        IReadOnlyDictionary<CandidateStage, int> reached =
            RecruitmentPipeline.Reached(stages, [At(CandidateStage.Interviewed)]);

        Assert.Equal(1, reached[CandidateStage.Applicants]);

        // Past Applicants, not yet at Offer.
        Assert.Equal(0, reached[CandidateStage.Offer]);
    }

    [Fact]
    public void ARoleWithNoApplicantsHasAFunnelOfZeroesRatherThanNoFunnel()
    {
        IReadOnlyDictionary<CandidateStage, int> reached =
            RecruitmentPipeline.Reached(EveryStage, []);

        Assert.Equal(EveryStage.Count, reached.Count);
        Assert.All(reached.Values, step => Assert.Equal(0, step));
    }

    // ── how long it took ────────────────────────────────────────────────────

    [Fact]
    public void DaysToFillRunsFromThePublishDateToTheAcceptance()
    {
        Vacancy role = Role(published: new DateTimeOffset(2026, 3, 9, 9, 0, 0, TimeSpan.Zero));

        int? days = Vacancies.DaysToFill(
            role,
            [
                Offer(
                    new DateTimeOffset(2026, 4, 1, 9, 0, 0, TimeSpan.Zero),
                    OfferStatus.Accepted,
                    new DateTimeOffset(2026, 4, 8, 16, 30, 0, TimeSpan.Zero)),
            ]);

        Assert.Equal(30, days);
    }

    // A role filled internally or from somebody already known was never advertised, and
    // still took time to fill. Measured from the day it was raised.
    [Fact]
    public void ARoleNeverAdvertisedIsMeasuredFromTheDayItWasRaised()
    {
        int? days = Vacancies.DaysToFill(
            Role(),
            [
                Offer(
                    Raised.AddDays(5),
                    OfferStatus.Accepted,
                    new DateTimeOffset(2026, 3, 12, 9, 0, 0, TimeSpan.Zero)),
            ]);

        Assert.Equal(10, days);
    }

    // Null, not zero. A role still out has no time-to-fill yet, and zero would drag
    // every average down towards the roles nobody has filled.
    [Fact]
    public void ARoleNobodyHasAcceptedHasNoTimeToFillYet()
    {
        Assert.Null(Vacancies.DaysToFill(Role(), []));

        Assert.Null(Vacancies.DaysToFill(
            Role(),
            [Offer(Raised.AddDays(5))]));

        Assert.Null(Vacancies.DaysToFill(
            Role(),
            [Offer(Raised.AddDays(5), OfferStatus.Rejected, Raised.AddDays(7))]));
    }

    // The first acceptance, not the last: a role for three people is filled by the time
    // the first one said yes as far as this figure is concerned, and the later hires are
    // counted in Hired.
    [Fact]
    public void TheFirstAcceptanceIsTheOneMeasured()
    {
        int? days = Vacancies.DaysToFill(
            Role(),
            [
                Offer(Raised, OfferStatus.Accepted, Raised.AddDays(40)),
                Offer(Raised, OfferStatus.Accepted, Raised.AddDays(12)),
            ]);

        Assert.Equal(12, days);
    }

    [Fact]
    public void DaysToFirstOfferIsMeasuredToTheOfferGoingOutRatherThanTheAnswer()
    {
        int? days = Vacancies.DaysToFirstOffer(
            Role(),
            [Offer(Raised.AddDays(21), OfferStatus.Accepted, Raised.AddDays(35))]);

        Assert.Equal(21, days);
    }

    [Fact]
    public void ARoleWithNoOfferOutHasNoDaysToFirstOffer()
    {
        Assert.Null(Vacancies.DaysToFirstOffer(Role(), []));
    }

    [Fact]
    public void DaysOpenRunsToTheClosingDateOnceItIsClosed()
    {
        Vacancy role = Role(
            published: new DateTimeOffset(2026, 3, 9, 9, 0, 0, TimeSpan.Zero),
            closed: new DateTimeOffset(2026, 5, 1, 9, 0, 0, TimeSpan.Zero));

        Assert.Equal(53, Vacancies.DaysOpen(role, Raised.AddYears(1)));
    }

    [Fact]
    public void DaysOpenRunsToTodayWhileItIsStillRunning()
    {
        Vacancy role = Role(published: new DateTimeOffset(2026, 3, 9, 9, 0, 0, TimeSpan.Zero));

        Assert.Equal(
            22, Vacancies.DaysOpen(role, new DateTimeOffset(2026, 3, 31, 9, 0, 0, TimeSpan.Zero)));
    }

    // A record whose dates are the wrong way round is a data problem, and minus four
    // days to fill is a worse way to report it than zero.
    [Fact]
    public void DatesTheWrongWayRoundReportZeroRatherThanANegativeNumber()
    {
        int? days = Vacancies.DaysToFill(
            Role(published: Raised.AddDays(30)),
            [Offer(Raised, OfferStatus.Accepted, Raised.AddDays(2))]);

        Assert.Equal(0, days);
    }
}
