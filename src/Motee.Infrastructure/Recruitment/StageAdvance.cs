using Microsoft.EntityFrameworkCore;
using Motee.Domain.Recruitment;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Recruitment;

// Moving the candidate as part of the action that earned the move.
//
// Shared because the four actions that drive a stage do not live together:
// scoring, offering and answering an offer are on CandidateService, while
// scheduling an interview is on InterviewService. Holding the gates in one
// place is what stops the two drifting into different ideas of when somebody
// reaches Interview.
//
// Nothing here saves. The stage is set on the tracked candidate and the caller
// saves it alongside its own row, so a refusal leaves the whole action unwritten
// rather than recording half of it.
internal static class StageAdvance
{
    public static async Task<MoveRefusal> ToAsync(
        MoteeDbContext dbContext,
        Candidate candidate,
        CandidateStage to,
        CancellationToken cancellationToken,
        IReadOnlyCollection<Scorecard>? pendingScorecards = null,
        IReadOnlyCollection<CandidateOffer>? pendingOffers = null)
    {
        Vacancy? vacancy = await dbContext.Vacancies
            .AsNoTracking()
            .FirstOrDefaultAsync(
                found => found.Id == candidate.VacancyId, cancellationToken);

        if (vacancy is null)
        {
            return MoveRefusal.StageNotEnabled;
        }

        IReadOnlyList<CandidateStage> stages = RecruitmentPipeline.StagesFor(vacancy.Stages);

        // A second scorecard, somebody already past this stage, or one since
        // rejected. None of those is a fault in the action, so the caller
        // carries on and saves.
        if (!RecruitmentPipeline.Advances(stages, candidate, to))
        {
            return MoveRefusal.None;
        }

        List<Scorecard> scorecards = await dbContext.Scorecards
            .AsNoTracking()
            .Where(scorecard => scorecard.CandidateId == candidate.Id)
            .ToListAsync(cancellationToken);

        Merge(scorecards, pendingScorecards, scorecard => scorecard.Id);

        List<CandidateOffer> offers = await dbContext.CandidateOffers
            .AsNoTracking()
            .Where(offer => offer.CandidateId == candidate.Id)
            .ToListAsync(cancellationToken);

        Merge(offers, pendingOffers, offer => offer.Id);

        int hired = await dbContext.Candidates
            .AsNoTracking()
            .CountAsync(
                other => other.VacancyId == candidate.VacancyId
                    && other.Stage == CandidateStage.Hired,
                cancellationToken);

        MoveRefusal refusal = RecruitmentPipeline.ActionRefusal(
            candidate, to, stages, scorecards, offers, vacancy.Openings, hired);

        if (refusal != MoveRefusal.None)
        {
            return refusal;
        }

        candidate.Stage = to;

        return MoveRefusal.None;
    }

    // Rows the caller has in hand but has not saved, standing in for the stored
    // ones. An offer being answered is tracked and modified while the query
    // above reads untracked rows, so without this the gate would still see it
    // as merely sent and refuse the hire it is being asked to allow.
    private static void Merge<T>(
        List<T> stored, IReadOnlyCollection<T>? pending, Func<T, Guid> id)
    {
        if (pending is null || pending.Count == 0)
        {
            return;
        }

        HashSet<Guid> replaced = [.. pending.Select(id)];

        stored.RemoveAll(row => replaced.Contains(id(row)));
        stored.AddRange(pending);
    }
}
