using Motee.Domain.Skills;

namespace Motee.Tests.Unit;

// The skills gap arithmetic.
//
// Small sums with four places the obvious reading is wrong in a way that still produces
// a plausible percentage:
//
//   · Nothing required is not a gap, and not a division by zero either.
//   · Surplus is not coverage above 100%, which would make a company look as though it
//     could lose a specialist without consequence.
//   · The bar is the highest level any job demands, not the lowest — counting somebody
//     at Working as available for an Expert seat claims coverage that is not there.
//   · Severity is derived from coverage, never stored: a gap changes every time anybody
//     is hired, assessed or leaves.
//
// Written before the service.
public class SkillGapTests
{
    private static SkillGap Gap(
        int required,
        int available,
        SkillProficiency bar = SkillProficiency.Working) =>
        Skills.GapFor(
            Guid.NewGuid(), "Cloud Architecture", SkillCategory.Technical,
            bar, required, available);

    // ── the counts ──────────────────────────────────────────────────────────

    [Fact]
    public void AShortfallIsTheDifferenceBetweenRequiredAndAvailable()
    {
        SkillGap gap = Gap(required: 8, available: 3);

        Assert.Equal(8, gap.RequiredCount);
        Assert.Equal(3, gap.AvailableCount);
        Assert.Equal(5, gap.GapCount);
        Assert.Equal(38, gap.CoveragePercent);
        Assert.Equal(SkillGapSeverity.Critical, gap.Severity);
    }

    [Fact]
    public void FullyCoveredIsNoGap()
    {
        SkillGap gap = Gap(required: 5, available: 5);

        Assert.Equal(0, gap.GapCount);
        Assert.Equal(100, gap.CoveragePercent);
        Assert.Equal(SkillGapSeverity.Adequate, gap.Severity);
    }

    // Six people holding a skill five seats need is not 120% covered. Letting it read
    // that way makes a company look as though it could lose one of them for free.
    [Fact]
    public void ASurplusDoesNotReadAsOverACentPerCent()
    {
        SkillGap gap = Gap(required: 5, available: 9);

        Assert.Equal(100, gap.CoveragePercent);
        Assert.Equal(0, gap.GapCount);
    }

    // A skill nobody's job asks for is not a gap, however few people have it — and the
    // arithmetic must not divide by zero getting there.
    [Fact]
    public void ASkillNobodyRequiresIsNotAGap()
    {
        SkillGap gap = Gap(required: 0, available: 0);

        Assert.Equal(0, gap.GapCount);
        Assert.Equal(100, gap.CoveragePercent);
        Assert.Equal(SkillGapSeverity.Adequate, gap.Severity);
    }

    [Fact]
    public void NobodyHoldingARequiredSkillIsWhollyUncovered()
    {
        SkillGap gap = Gap(required: 4, available: 0);

        Assert.Equal(4, gap.GapCount);
        Assert.Equal(0, gap.CoveragePercent);
        Assert.Equal(SkillGapSeverity.Critical, gap.Severity);
    }

    // ── severity ────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(0, SkillGapSeverity.Critical)]
    [InlineData(49, SkillGapSeverity.Critical)]
    [InlineData(50, SkillGapSeverity.Moderate)]
    [InlineData(74, SkillGapSeverity.Moderate)]
    [InlineData(75, SkillGapSeverity.Adequate)]
    [InlineData(100, SkillGapSeverity.Adequate)]
    public void SeverityFollowsCoverage(int coverage, SkillGapSeverity expected)
    {
        Assert.Equal(expected, Skills.SeverityFor(coverage));
    }

    // ── the bar ─────────────────────────────────────────────────────────────

    // Where one job needs Expert and another Working, the bar is Expert. Taking the
    // lowest would count somebody at Working as available for the Expert seat, which is
    // coverage the company does not have.
    [Fact]
    public void TheBarIsTheHighestLevelAnyJobDemands()
    {
        Assert.Equal(
            SkillProficiency.Expert,
            Skills.BarFor(
            [
                SkillProficiency.Working,
                SkillProficiency.Expert,
                SkillProficiency.Practitioner,
            ]));
    }

    // Nothing demanded is the lowest bar rather than an exception: a skill in the
    // catalogue that no job asks for still has to describe itself.
    [Fact]
    public void NoDemandMeansTheLowestBar()
    {
        Assert.Equal(SkillProficiency.Awareness, Skills.BarFor([]));
    }

    [Fact]
    public void ProficiencyAtOrAboveTheBarMeetsIt()
    {
        Assert.True(Skills.Meets(SkillProficiency.Expert, SkillProficiency.Working));
        Assert.True(Skills.Meets(SkillProficiency.Working, SkillProficiency.Working));
        Assert.False(Skills.Meets(SkillProficiency.Awareness, SkillProficiency.Working));
    }

    // ── staleness ───────────────────────────────────────────────────────────

    // An assessment nobody has revisited is not wrong, but it is not current either.
    [Fact]
    public void AnOldAssessmentIsStale()
    {
        DateOnly today = new(2026, 6, 30);

        Assert.True(Skills.IsStale(new DateOnly(2024, 1, 1), today, afterMonths: 18));
        Assert.False(Skills.IsStale(new DateOnly(2026, 1, 1), today, afterMonths: 18));
    }

    // Never assessed is stale too: a self-declared skill with no date behind it is the
    // weakest claim of all, and treating it as current is how a succession plan comes
    // to rest on nobody's judgement.
    [Fact]
    public void ASkillNeverAssessedIsStale()
    {
        Assert.True(Skills.IsStale(null, new DateOnly(2026, 6, 30), afterMonths: 18));
    }
}
