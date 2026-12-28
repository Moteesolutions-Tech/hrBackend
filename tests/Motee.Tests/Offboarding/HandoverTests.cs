using Motee.Domain.Offboarding;

namespace Motee.Tests.Offboarding;

// The one rule the handover adds, on its own without a database: does it stand in the
// way of signing the exit off. Everything else about a handover — who the successor is,
// what the notes say — is recorded rather than decided, and is covered end to end in
// OffboardingHandoverTests.
public class HandoverTests
{
    private static OffboardingHandoverStep Step(int sequence, bool completed) => new()
    {
        Id = Guid.NewGuid(),
        TenantId = Guid.NewGuid(),
        HandoverId = Guid.NewGuid(),
        Label = Handovers.Standard[sequence],
        Sequence = sequence,
        Completed = completed,
    };

    private static OffboardingHandover Handover(bool required) => new()
    {
        Id = Guid.NewGuid(),
        TenantId = Guid.NewGuid(),
        OffboardingRecordId = Guid.NewGuid(),
        Required = required,
    };

    // The case that matters most, and the one that would be a loophole if it went the
    // other way: an exit opened before this feature existed has no handover row at all,
    // and must still be completable.
    [Fact]
    public void AnExitWithNoHandoverIsNotBlocked() =>
        Assert.False(Handovers.Blocks(null, []));

    [Fact]
    public void AHandoverNobodyRequiredIsNotBlocking() =>
        Assert.False(Handovers.Blocks(Handover(required: false), [Step(0, completed: false)]));

    [Fact]
    public void ARequiredHandoverWithAStepOutstandingBlocks() =>
        Assert.True(Handovers.Blocks(
            Handover(required: true), [Step(0, completed: true), Step(1, completed: false)]));

    [Fact]
    public void ARequiredHandoverWithEveryStepDoneDoesNotBlock() =>
        Assert.False(Handovers.Blocks(
            Handover(required: true), [Step(0, completed: true), Step(1, completed: true)]));

    // A required handover with no steps at all. Not reachable through the service, which
    // creates the five together with the row, but the rule should not depend on that:
    // "every step is done" of nothing is true, and refusing here would block an exit over
    // a checklist that does not exist.
    [Fact]
    public void ARequiredHandoverWithNoStepsDoesNotBlock() =>
        Assert.False(Handovers.Blocks(Handover(required: true), []));

    // The register reads counts and the gate reads steps, and the badge beside a row has
    // to agree with the button that row offers. Two expressions, held to each other here
    // rather than trusted to stay in step.
    [Theory]
    [InlineData(true, 0, 5)]
    [InlineData(true, 4, 5)]
    [InlineData(true, 5, 5)]
    [InlineData(true, 0, 0)]
    [InlineData(false, 0, 5)]
    [InlineData(false, 5, 5)]
    public void TheCountsRuleAgreesWithTheStepsRule(bool required, int completed, int total)
    {
        List<OffboardingHandoverStep> steps =
        [
            .. Enumerable.Range(0, total).Select(index => Step(index, index < completed)),
        ];

        Assert.Equal(
            Handovers.Blocks(Handover(required), steps),
            Handovers.Blocks(required, completed, total));
    }

    // Five, in the order they should be worked. Pinned because the sequence is stored on
    // each row at creation and the screen renders by it — reordering this list would
    // renumber new handovers and leave existing ones reading in the old order.
    [Fact]
    public void TheStandardStepsAreTheFiveTheScreenShows()
    {
        Assert.Equal(5, Handovers.Standard.Count);
        Assert.Equal("Handover document written", Handovers.Standard[0]);
        Assert.Equal("Files, systems and credentials documented", Handovers.Standard[4]);
        Assert.All(Handovers.Standard, label => Assert.True(label.Length <= Handovers.LongestLabel));
    }
}
