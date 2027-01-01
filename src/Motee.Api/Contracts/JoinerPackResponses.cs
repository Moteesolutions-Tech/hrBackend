using Motee.Application.Onboarding;

namespace Motee.Api.Contracts;

// How a joiner-pack outcome reads, shared by the two ways into the same form: the
// one-time link a joiner has before they have an account, and the signed-in route
// they use after HR sends the form back for correction.
//
// One copy, because two would be two wordings for the same refusal - and the whole
// reason the signed-in route exists is that somebody hit the same form through a
// different door and got a different answer.
internal static class JoinerPackResponses
{
    public static string StatusFor(JoinerPackOutcome outcome) => outcome switch
    {
        JoinerPackOutcome.NotFound => MoteeStatusCodes.NotFound,

        // Not an invalid request: the form is fine, the prerequisite is not met.
        JoinerPackOutcome.ConsentMissing or JoinerPackOutcome.Incomplete =>
            MoteeStatusCodes.Conflict,
        _ => MoteeStatusCodes.InvalidRequest,
    };

    public static string MessageFor(JoinerPackOutcome outcome) => outcome switch
    {
        JoinerPackOutcome.NotFound => "Not found.",
        JoinerPackOutcome.ConsentMissing =>
            "Please accept the privacy notice before entering your details.",
        JoinerPackOutcome.NotApplicable => "That is not asked for in this country.",
        JoinerPackOutcome.UnknownFile => "That file could not be found.",
        JoinerPackOutcome.Incomplete => "Some required details are still missing.",
        JoinerPackOutcome.ContradictorySource =>
            "Choose either a P45 or the Starter Checklist, and fill in the one you chose.",
        JoinerPackOutcome.InvalidGuarantors => "Two guarantors are required.",
        _ => "Could not save.",
    };
}
