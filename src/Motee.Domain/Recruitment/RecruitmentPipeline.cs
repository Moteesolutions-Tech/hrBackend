namespace Motee.Domain.Recruitment;

// Why a move was refused.
//
// An enum rather than a string, so the API can map each to a message and the
// tests can assert on the reason rather than on wording. The frontend has the
// same rules in its own board, which is exactly why they are written down here
// too: a rule enforced only in the client is a rule any other client ignores.
public enum MoveRefusal
{
    None,

    AlreadyThere,

    // Rejected candidates do not move. Restoring them is a separate, deliberate
    // act, so nobody is quietly resurrected by a drag of a card.
    Rejected,

    // Nor do candidates who pulled out. Separate from Rejected because the message
    // differs: "you turned them down" and "they went elsewhere" send the hiring team
    // to different places, and only one of them is a decision they can reverse.
    Withdrawn,

    // The target stage is switched off for this role.
    StageNotEnabled,

    // Two stages at once. Skipping loses the interview or offer record for that
    // candidate, which is the evidence the later stages are read through.
    SkipsAStage,

    // Nobody has rated the interview yet.
    NotScored,

    NoOffer,

    OfferNotAccepted,

    OfferDeclined,

    // The role is funded for a number of people and that number is seated.
    NoOpeningsLeft,
}

// How far a candidate has got, as a table rather than as conditionals spread
// across whichever screen happens to be moving them.
//
// Every gate here exists because of a way the evidence goes missing. Without
// the score gate, a candidate reaches an offer with nothing recorded and the
// score column on the later stages is decoration. Without the offer gate,
// somebody is onboarded before they have said yes. Without the capacity gate,
// a role approved for two seats three, and the vacancy's own "filled" badge
// then reports a number Finance never signed off.
public static class RecruitmentPipeline
{
    // Pipeline order. Applicants and Hired are always in it; the middle three
    // are per-role.
    public static readonly IReadOnlyList<CandidateStage> Order =
    [
        CandidateStage.Applicants,
        CandidateStage.Interview,
        CandidateStage.Interviewed,
        CandidateStage.Offer,
        CandidateStage.Hired,
    ];

    // A role's enabled stages, in order, with the two mandatory ones put back
    // if they are missing. A stored list written before a stage existed would
    // otherwise drop that stage from the role forever.
    public static IReadOnlyList<CandidateStage> StagesFor(IEnumerable<CandidateStage> enabled)
    {
        HashSet<CandidateStage> set = [.. enabled];

        set.Add(CandidateStage.Applicants);
        set.Add(CandidateStage.Hired);

        return [.. Order.Where(set.Contains)];
    }

    // How many candidates got as far as each stage, which is a different question from
    // how many are sitting in it.
    //
    // A board counts who is in each column now; a funnel counts who ever reached it. One
    // candidate at Offer means the Interview column reads zero and the Interview step of
    // the funnel reads one, and a client drawing a funnel from the columns reports a
    // company that interviews nobody.
    //
    // Derivable without a stage history because of a deliberate decision made elsewhere:
    // rejection is a status, not a stage, so a rejected candidate keeps the stage they
    // got to (see CandidateStatus). "Rejected at offer" and "rejected on sight" stay
    // different facts, which is exactly what a funnel is made of.
    //
    // Ranked against Order rather than against the role's own enabled stages, so somebody
    // sitting at a stage the role has since switched off still counts towards every step
    // they are past, instead of falling out of the funnel altogether.
    public static IReadOnlyDictionary<CandidateStage, int> Reached(
        IReadOnlyList<CandidateStage> stages,
        IReadOnlyCollection<Candidate> candidates)
    {
        Dictionary<CandidateStage, int> reached = [];

        foreach (CandidateStage stage in stages)
        {
            int step = IndexOf(Order, stage);

            reached[stage] = candidates.Count(
                candidate => IndexOf(Order, candidate.Stage) >= step);
        }

        return reached;
    }

    // IReadOnlyList has no IndexOf of its own, and the span overload does not
    // apply to an interface.
    private static int IndexOf(IReadOnlyList<CandidateStage> stages, CandidateStage stage)
    {
        for (int index = 0; index < stages.Count; index++)
        {
            if (stages[index] == stage)
            {
                return index;
            }
        }

        return -1;
    }

    // Whether an action belonging to `to` has anybody to move.
    //
    // False is the ordinary answer for a second scorecard, for a candidate
    // already past the stage, and for one since rejected — none of which is a
    // fault in the action. Where the answer is true the move still has to pass
    // ActionRefusal; a target the role does not run is reported true here on
    // purpose, so that disagreement is named rather than silently ignored.
    public static bool Advances(
        IReadOnlyList<CandidateStage> stages,
        Candidate candidate,
        CandidateStage to)
    {
        // Scoring the interview of somebody since turned down is a record worth
        // keeping. Moving them is not, and it is not why the action fails. Somebody who
        // pulled out is the same: the record stands, the movement does not.
        if (Candidates.IsOutOfTheRunning(candidate.Status))
        {
            return false;
        }

        int target = IndexOf(stages, to);

        if (target < 0)
        {
            return true;
        }

        // A candidate sitting at a stage the role has since switched off comes
        // back -1, which is behind everything, and is pulled forward.
        return IndexOf(stages, candidate.Stage) < target;
    }

    // The refusal for a move an action is driving rather than a hand dragging.
    //
    // Every gate from Refusal except SkipsAStage. A drag two stages along is
    // refused because the stage it stepped over is the evidence the next one
    // reads; an action is that evidence, so an offer sent to somebody still
    // under Applicants lands them at Offer rather than being turned away.
    public static MoveRefusal ActionRefusal(
        Candidate candidate,
        CandidateStage to,
        IReadOnlyList<CandidateStage> stages,
        IReadOnlyCollection<Scorecard> scorecards,
        IReadOnlyCollection<CandidateOffer> offers,
        int openings,
        int hired) =>
        Refusal(candidate, to, stages, scorecards, offers, openings, hired, oneStepOnly: false);

    public static MoveRefusal Refusal(
        Candidate candidate,
        CandidateStage to,
        IReadOnlyList<CandidateStage> stages,
        IReadOnlyCollection<Scorecard> scorecards,
        IReadOnlyCollection<CandidateOffer> offers,
        int openings,
        int hired) =>
        Refusal(candidate, to, stages, scorecards, offers, openings, hired, oneStepOnly: true);

    private static MoveRefusal Refusal(
        Candidate candidate,
        CandidateStage to,
        IReadOnlyList<CandidateStage> stages,
        IReadOnlyCollection<Scorecard> scorecards,
        IReadOnlyCollection<CandidateOffer> offers,
        int openings,
        int hired,
        bool oneStepOnly)
    {
        if (candidate.Stage == to)
        {
            return MoveRefusal.AlreadyThere;
        }

        if (candidate.Status == CandidateStatus.Rejected)
        {
            return MoveRefusal.Rejected;
        }

        if (candidate.Status == CandidateStatus.Withdrawn)
        {
            return MoveRefusal.Withdrawn;
        }

        if (!stages.Contains(to))
        {
            return MoveRefusal.StageNotEnabled;
        }

        int from = IndexOf(stages, candidate.Stage);
        int target = IndexOf(stages, to);

        // Checked before the gates below so the message names the real problem.
        // Somebody dragged from Applicant to Interviewed is being told to go via
        // the interview, not to score a meeting that was never arranged.
        //
        // Moving backwards is allowed. A candidate sent back a stage is a
        // correction, and refusing it would leave the only fix as a rejection.
        if (oneStepOnly && from >= 0 && target > from + 1)
        {
            return MoveRefusal.SkipsAStage;
        }

        if (to == CandidateStage.Interviewed
            && Scorecards.AverageFor(scorecards) is null)
        {
            return MoveRefusal.NotScored;
        }

        if (to == CandidateStage.Hired)
        {
            // Held here as well as in the stage order, because the offer stage
            // can be switched off for a role — and a role that makes no formal
            // offers still must not hire somebody who declined one.
            if (!Offers.Accepted(offers))
            {
                return offers.Count == 0
                    ? MoveRefusal.NoOffer
                    : Offers.Declined(offers)
                        ? MoveRefusal.OfferDeclined
                        : MoveRefusal.OfferNotAccepted;
            }

            if (hired >= Math.Max(1, openings))
            {
                return MoveRefusal.NoOpeningsLeft;
            }
        }

        return MoveRefusal.None;
    }
}
