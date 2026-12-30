using System.Reflection;
using Motee.Domain.Recruitment;

namespace Motee.Tests.Api;

// Every refusal a pipeline can produce has to say which one it was.
//
// The same guard VacancyOutcomeMappingTests, ReportDeliveryRefusalMappingTests and
// BranchReportRefusalMappingTests hold. The flow builder is the screen where it matters
// most: a flow holds five stages, each with up to two gates, each with a list of
// conditions or questions, and "that pipeline could not be saved" against all of that is
// not an error message.
//
// Reflection rather than a request per refusal: the gap is a missing switch arm, and that
// is visible without a database. A new member of the enum fails this test until somebody
// decides what it says.
public class RecruitmentFlowRefusalMappingTests
{
    [Fact]
    public void EveryRefusalHasItsOwnMessage()
    {
        string fallback = Message(RecruitmentFlowRefusal.None, null);

        List<string> unnamed =
        [
            .. Enum.GetValues<RecruitmentFlowRefusal>()
                .Where(refusal => refusal != RecruitmentFlowRefusal.None)
                .Where(refusal => Message(refusal, CandidateStage.Interview) == fallback)
                .Select(refusal => refusal.ToString()),
        ];

        Assert.True(
            unnamed.Count == 0,
            "These refusals fall through to the generic message, so the builder is told "
            + "nothing about what to change: " + string.Join(", ", unnamed));
    }

    // Only the two "not there" refusals are 404s. A stage the role does not run is a
    // request that was understood and refused — answering 404 would have the screen
    // telling a recruiter the applicant has gone.
    [Theory]
    [InlineData(RecruitmentFlowRefusal.VacancyNotFound, "404")]
    [InlineData(RecruitmentFlowRefusal.CandidateNotFound, "404")]
    [InlineData(RecruitmentFlowRefusal.StageNotEnabled, "400")]
    [InlineData(RecruitmentFlowRefusal.QuizNotSent, "400")]
    [InlineData(RecruitmentFlowRefusal.UnknownField, "400")]
    [InlineData(RecruitmentFlowRefusal.NoQuizOnThatStage, "400")]
    public void TheStatusSaysWhetherSomethingIsMissingOrRefused(
        RecruitmentFlowRefusal refusal,
        string expected) =>
        Assert.Contains(expected, Status(refusal), StringComparison.Ordinal);

    // The refusals that are about one stage name it, because the builder opens the panel
    // the message points at and five stages is five places to look.
    [Theory]
    [InlineData(RecruitmentFlowRefusal.DuplicateStage)]
    [InlineData(RecruitmentFlowRefusal.UnknownField)]
    [InlineData(RecruitmentFlowRefusal.CriteriaGateHasNoConditions)]
    [InlineData(RecruitmentFlowRefusal.QuizGateHasNoQuestions)]
    [InlineData(RecruitmentFlowRefusal.ThresholdAboveTheQuizTotal)]
    [InlineData(RecruitmentFlowRefusal.StageNotEnabled)]
    public void ARefusalAboutOneStageNamesIt(RecruitmentFlowRefusal refusal)
    {
        Assert.Contains("Interviewed", Message(refusal, CandidateStage.Interviewed),
            StringComparison.Ordinal);

        // And reads sensibly with no stage to name, which is what the candidate-side
        // endpoints pass — they know the stage from the route and do not repeat it.
        Assert.Contains("That stage", Message(refusal, null), StringComparison.Ordinal);
    }

    // A new stage added to the enum falls into the catch-all and is described as "That
    // stage", which would read as a bug in a message naming the other four by name.
    [Fact]
    public void EveryStageIsNamedRatherThanDescribedGenerically()
    {
        List<string> generic =
        [
            .. Enum.GetValues<CandidateStage>()
                .Where(stage => Message(RecruitmentFlowRefusal.StageNotEnabled, stage)
                    == Message(RecruitmentFlowRefusal.StageNotEnabled, null))
                .Select(stage => stage.ToString()),
        ];

        Assert.True(
            generic.Count == 0,
            "These stages have no wording of their own, so a refusal about one reads as "
            + "\"That stage\": " + string.Join(", ", generic));
    }

    private static string Message(RecruitmentFlowRefusal refusal, CandidateStage? offending) =>
        (string)Mapper("MessageFor").Invoke(null, [refusal, offending])!;

    private static string Status(RecruitmentFlowRefusal refusal) =>
        (string)Mapper("StatusFor").Invoke(null, [refusal])!;

    private static MethodInfo Mapper(string name)
    {
        Type messages = typeof(Motee.Api.Contracts.ApiControllerBase).Assembly
            .GetType("Motee.Api.Contracts.RecruitmentFlowMessages")!;

        return messages.GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Single(method => method.Name == name);
    }
}
