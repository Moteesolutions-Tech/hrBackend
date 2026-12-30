using Motee.Domain.Recruitment;

namespace Motee.Api.Contracts;

// What a flow refusal says, and with what status.
//
// Shared rather than duplicated in each controller, because the same refusals come back
// from two of them: the builder lives on the vacancy and the gates are run against a
// candidate, and a refusal that read differently depending on which endpoint produced it
// would be the same fault described two ways.
internal static class RecruitmentFlowMessages
{
    public static string StatusFor(RecruitmentFlowRefusal refusal) => refusal switch
    {
        RecruitmentFlowRefusal.VacancyNotFound
            or RecruitmentFlowRefusal.CandidateNotFound => MoteeStatusCodes.NotFound,

        // Not a 404. The stage exists and the role does not run it, which is a different
        // thing from a candidate who is not there — and a 404 would have the screen
        // telling somebody the applicant has gone.
        _ => MoteeStatusCodes.InvalidRequest,
    };

    public static string MessageFor(
        RecruitmentFlowRefusal refusal,
        CandidateStage? offending = null) => refusal switch
        {
            RecruitmentFlowRefusal.VacancyNotFound => "Vacancy not found.",
            RecruitmentFlowRefusal.CandidateNotFound => "Candidate not found.",

            RecruitmentFlowRefusal.DuplicateStage =>
                $"{Describe(offending)} is configured twice. Each stage has one entry.",

            RecruitmentFlowRefusal.GateOnTheEntryStage =>
                "Applicants is the way in, so there is nothing to let people past. "
                + "Put the gate on the stage you want them screened for.",

            RecruitmentFlowRefusal.UnknownField =>
                $"A condition on {Describe(offending)} asks about a question this role's "
                + "application form does not have. Add the question back, or take the "
                + "condition off.",

            RecruitmentFlowRefusal.CriteriaGateHasNoConditions =>
                $"The criteria gate on {Describe(offending)} has no conditions, so it "
                + "would pass everybody. Add one, or turn the gate off.",

            RecruitmentFlowRefusal.QuizGateHasNoQuestions =>
                $"The quiz on {Describe(offending)} has no questions.",

            RecruitmentFlowRefusal.ThresholdAboveTheQuizTotal =>
                $"The pass mark on {Describe(offending)} is higher than the quiz is worth, "
                + "so nobody could pass it.",

            RecruitmentFlowRefusal.QuestionHasNoCorrectAnswer =>
                "One quiz question has no correct answer, so it cannot be marked.",

            RecruitmentFlowRefusal.TooManyQuestions =>
                $"A quiz takes at most {RecruitmentFlows.MostQuestions} questions.",

            RecruitmentFlowRefusal.BehaviourNotAvailableOnThatStage =>
                "Auto-scheduling belongs to the interview stage and auto-confirming to "
                + "hired. Neither is available on the others.",

            RecruitmentFlowRefusal.StageNotEnabled =>
                $"{Describe(offending)} is switched off for this role.",

            RecruitmentFlowRefusal.NoQuizOnThatStage => "There is no quiz on that stage.",

            RecruitmentFlowRefusal.QuizNotSent =>
                "Send them the quiz before recording what they answered.",

            RecruitmentFlowRefusal.NoCriteriaOnThatStage =>
                "There are no criteria on that stage to check against.",

            _ => "That pipeline could not be saved.",
        };

    private static string Describe(CandidateStage? stage) => stage switch
    {
        CandidateStage.Applicants => "Applicants",
        CandidateStage.Interview => "Interview",
        CandidateStage.Interviewed => "Interviewed",
        CandidateStage.Offer => "Offer",
        CandidateStage.Hired => "Hired",
        _ => "That stage",
    };
}
