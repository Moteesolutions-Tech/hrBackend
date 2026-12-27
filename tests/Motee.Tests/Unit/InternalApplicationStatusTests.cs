using Motee.Domain.Recruitment;

namespace Motee.Tests.Unit;

// What an employee is told about their own application, derived from the candidate
// record rather than tracked beside it.
//
// Two funnels kept in step by hand is two funnels that disagree, and the one staff read
// is the one that would go stale. So there is one mapping, it is total, and this pins
// it.
public class InternalApplicationStatusTests
{
    [Theory]
    [InlineData(CandidateStage.Applicants, InternalApplicationStatus.Submitted)]
    [InlineData(CandidateStage.Interview, InternalApplicationStatus.UnderReview)]
    [InlineData(CandidateStage.Interviewed, InternalApplicationStatus.Shortlisted)]
    [InlineData(CandidateStage.Offer, InternalApplicationStatus.Shortlisted)]
    [InlineData(CandidateStage.Hired, InternalApplicationStatus.Appointed)]
    public void EachStageHasAnAnswer(CandidateStage stage, InternalApplicationStatus expected) =>
        Assert.Equal(expected, InternalApplications.StatusFor(stage, CandidateStatus.Active));

    // Rejection is a status rather than a stage on the candidate — somebody rejected at
    // offer keeps the stage they reached — so it has to win here regardless of how far
    // they got.
    [Theory]
    [InlineData(CandidateStage.Applicants)]
    [InlineData(CandidateStage.Interview)]
    [InlineData(CandidateStage.Offer)]
    public void RejectionOutranksTheStage(CandidateStage stage) =>
        Assert.Equal(
            InternalApplicationStatus.Rejected,
            InternalApplications.StatusFor(stage, CandidateStatus.Rejected));

    // Every stage is mapped. A stage added later with no answer here would silently
    // report Submitted to somebody who had reached an interview.
    [Fact]
    public void NoStageFallsThrough()
    {
        foreach (CandidateStage stage in Enum.GetValues<CandidateStage>())
        {
            InternalApplicationStatus status =
                InternalApplications.StatusFor(stage, CandidateStatus.Active);

            Assert.True(
                stage == CandidateStage.Applicants
                    || status != InternalApplicationStatus.Submitted,
                $"{stage} falls through to Submitted.");
        }
    }

    [Fact]
    public void AWithdrawnApplicationIsNotOverwritten()
    {
        Assert.False(InternalApplications.Mirrors(InternalApplicationStatus.Withdrawn));

        foreach (InternalApplicationStatus status in Enum.GetValues<InternalApplicationStatus>()
            .Where(value => value != InternalApplicationStatus.Withdrawn))
        {
            Assert.True(InternalApplications.Mirrors(status));
        }
    }
}
