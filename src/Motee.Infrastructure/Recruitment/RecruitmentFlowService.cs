using Microsoft.EntityFrameworkCore;
using Motee.Application.Recruitment;
using Motee.Domain.Recruitment;
using Motee.Infrastructure.Persistence;

namespace Motee.Infrastructure.Recruitment;

internal sealed class RecruitmentFlowService(
    MoteeDbContext dbContext,
    TimeProvider timeProvider) : IRecruitmentFlowService
{
    public async Task<RecruitmentFlowDto?> FlowAsync(
        Guid vacancyId,
        CancellationToken cancellationToken = default)
    {
        Vacancy? vacancy = await dbContext.Vacancies
            .AsNoTracking()
            .FirstOrDefaultAsync(row => row.Id == vacancyId, cancellationToken);

        return vacancy is null ? null : Describe(vacancy);
    }

    public async Task<RecruitmentFlowResult> SaveFlowAsync(
        Guid vacancyId,
        RecruitmentFlowRequest request,
        CancellationToken cancellationToken = default)
    {
        Vacancy? vacancy = await dbContext.Vacancies
            .FirstOrDefaultAsync(row => row.Id == vacancyId, cancellationToken);

        if (vacancy is null)
        {
            return RecruitmentFlowResult.Failed(RecruitmentFlowRefusal.VacancyNotFound);
        }

        List<FlowStage> flow =
        [
            .. request.Stages.Select(stage => new FlowStage
            {
                Type = stage.Type,
                Gate = stage.Gate,
                AutoSchedule = stage.AutoSchedule,
                AutoConfirm = stage.AutoConfirm,
            }),
        ];

        // Checked against the form as it stands, which is why the builder sends the form
        // and the flow from one screen: a condition naming a question deleted five
        // minutes ago has to be refused now rather than every morning from now on.
        if (RecruitmentFlows.Check(flow, vacancy.ApplicationForm, out CandidateStage? offending)
            is RecruitmentFlowRefusal refusal and not RecruitmentFlowRefusal.None)
        {
            return RecruitmentFlowResult.Failed(refusal, offending);
        }

        // Enablement is the vacancy's, not the flow's. Applicants and Hired go back in
        // whatever the request says — StagesFor does that — because a pipeline with no
        // entry or no end is not one.
        vacancy.Stages =
        [
            .. RecruitmentPipeline.StagesFor(
                request.Stages.Where(stage => stage.Enabled).Select(stage => stage.Type)),
        ];

        vacancy.Flow = flow;
        vacancy.UpdatedAt = timeProvider.GetUtcNow();

        await dbContext.SaveChangesAsync(cancellationToken);

        return RecruitmentFlowResult.Ok(Describe(vacancy));
    }

    public async Task<GateProgressResult> SendQuizAsync(
        Guid candidateId,
        CandidateStage stage,
        CancellationToken cancellationToken = default)
    {
        (Candidate? candidate, Vacancy? vacancy, RecruitmentFlowRefusal refusal) =
            await LoadAsync(candidateId, stage, cancellationToken);

        if (candidate is null || vacancy is null)
        {
            return GateProgressResult.Failed(refusal);
        }

        if (QuizOn(vacancy, stage) is null)
        {
            return GateProgressResult.Failed(RecruitmentFlowRefusal.NoQuizOnThatStage);
        }

        DateTimeOffset now = timeProvider.GetUtcNow();

        // Sending again clears the score. A quiz re-sent is a second attempt, and leaving
        // the first score behind would have the panel showing a result for a sitting that
        // has not happened yet.
        Record(candidate, stage, new CandidateGateProgress { QuizSentAt = now });

        await dbContext.SaveChangesAsync(cancellationToken);

        return GateProgressResult.Ok(Describe(candidate, vacancy, stage), callsForRejection: false);
    }

    public async Task<GateProgressResult> RecordQuizAsync(
        Guid candidateId,
        CandidateStage stage,
        QuizSubmissionRequest request,
        CancellationToken cancellationToken = default)
    {
        (Candidate? candidate, Vacancy? vacancy, RecruitmentFlowRefusal refusal) =
            await LoadAsync(candidateId, stage, cancellationToken);

        if (candidate is null || vacancy is null)
        {
            return GateProgressResult.Failed(refusal);
        }

        if (QuizOn(vacancy, stage) is not QuizGate quiz)
        {
            return GateProgressResult.Failed(RecruitmentFlowRefusal.NoQuizOnThatStage);
        }

        // Answers to a quiz nobody sent are answers somebody typed. The only way to sit a
        // quiz is to be sent one, and a score with no send behind it is not a result.
        if (candidate.GateProgress.GetValueOrDefault(stage)?.QuizSentAt is null)
        {
            return GateProgressResult.Failed(RecruitmentFlowRefusal.QuizNotSent);
        }

        (int score, _, bool passed) = RecruitmentFlows.Grade(quiz, request.Answers);

        Record(
            candidate,
            stage,
            candidate.GateProgress[stage] with { QuizScore = score, Passed = passed });

        await dbContext.SaveChangesAsync(cancellationToken);

        return GateProgressResult.Ok(
            Describe(candidate, vacancy, stage),
            !passed && quiz.OnFail == GateFailAction.Reject);
    }

    public async Task<GateProgressResult> CheckCriteriaAsync(
        Guid candidateId,
        CandidateStage stage,
        CancellationToken cancellationToken = default)
    {
        (Candidate? candidate, Vacancy? vacancy, RecruitmentFlowRefusal refusal) =
            await LoadAsync(candidateId, stage, cancellationToken);

        if (candidate is null || vacancy is null)
        {
            return GateProgressResult.Failed(refusal);
        }

        if (RecruitmentFlows.For(vacancy.Flow, stage)?.Gate?.Criteria is not CriteriaGate gate)
        {
            return GateProgressResult.Failed(RecruitmentFlowRefusal.NoCriteriaOnThatStage);
        }

        bool passed = RecruitmentFlows.Satisfies(
            gate, candidate.Answers, vacancy.ApplicationForm);

        CandidateGateProgress held = candidate.GateProgress.GetValueOrDefault(stage)
            ?? new CandidateGateProgress();

        Record(candidate, stage, held with { Passed = passed });

        await dbContext.SaveChangesAsync(cancellationToken);

        return GateProgressResult.Ok(
            Describe(candidate, vacancy, stage),
            !passed && gate.OnFail == GateFailAction.Reject);
    }

    private async Task<(Candidate? Candidate, Vacancy? Vacancy, RecruitmentFlowRefusal Refusal)>
        LoadAsync(Guid candidateId, CandidateStage stage, CancellationToken cancellationToken)
    {
        Candidate? candidate = await dbContext.Candidates
            .FirstOrDefaultAsync(row => row.Id == candidateId, cancellationToken);

        if (candidate is null)
        {
            return (null, null, RecruitmentFlowRefusal.CandidateNotFound);
        }

        Vacancy? vacancy = await dbContext.Vacancies
            .AsNoTracking()
            .FirstOrDefaultAsync(row => row.Id == candidate.VacancyId, cancellationToken);

        if (vacancy is null)
        {
            return (null, null, RecruitmentFlowRefusal.VacancyNotFound);
        }

        // A gate on a stage the role does not run is a gate nobody passes through.
        // Refused rather than evaluated, because recording a verdict for a stage the
        // board does not draw leaves a result nobody can see or clear.
        return RecruitmentPipeline.StagesFor(vacancy.Stages).Contains(stage)
            ? (candidate, vacancy, RecruitmentFlowRefusal.None)
            : (null, null, RecruitmentFlowRefusal.StageNotEnabled);
    }

    private static QuizGate? QuizOn(Vacancy vacancy, CandidateStage stage) =>
        RecruitmentFlows.For(vacancy.Flow, stage)?.Gate?.Quiz;

    // Reassigned rather than mutated in place. The column is jsonb behind a value
    // comparer, and a dictionary changed in place compares equal to its own snapshot on
    // some paths — reassigning is the form that is always detected.
    private static void Record(
        Candidate candidate,
        CandidateStage stage,
        CandidateGateProgress progress) =>
        candidate.GateProgress = new Dictionary<CandidateStage, CandidateGateProgress>(
            candidate.GateProgress)
        {
            [stage] = progress,
        };

    private static RecruitmentFlowDto Describe(Vacancy vacancy)
    {
        HashSet<CandidateStage> enabled = [.. RecruitmentPipeline.StagesFor(vacancy.Stages)];

        return new RecruitmentFlowDto
        {
            VacancyId = vacancy.Id,
            ApplicationForm = vacancy.ApplicationForm,
            Stages =
            [
                // Every stage in pipeline order, configured or not. A role saved before a
                // stage existed has no entry for it and gets the unconfigured default,
                // which is how it gains the stage instead of quietly losing it.
                .. RecruitmentPipeline.Order.Select(stage =>
                {
                    FlowStage? held = RecruitmentFlows.For(vacancy.Flow, stage);

                    return new FlowStageDto
                    {
                        Type = stage,
                        Enabled = enabled.Contains(stage),
                        Gate = held?.Gate,
                        AutoSchedule = held?.AutoSchedule ?? false,
                        AutoConfirm = held?.AutoConfirm ?? false,
                    };
                }),
            ],
        };
    }

    private static GateProgressDto Describe(
        Candidate candidate,
        Vacancy vacancy,
        CandidateStage stage)
    {
        CandidateGateProgress held = candidate.GateProgress.GetValueOrDefault(stage)
            ?? new CandidateGateProgress();

        StageGate? gate = RecruitmentFlows.For(vacancy.Flow, stage)?.Gate;
        QuizGate? quiz = gate?.Quiz;

        return new GateProgressDto
        {
            Stage = stage,
            QuizSentAt = held.QuizSentAt,
            QuizScore = held.QuizScore,

            // Out of the gate as it stands now rather than as it stood at the sitting. A
            // score of 4 means nothing without a total, and holding a stale one would
            // have the panel reporting a mark out of a quiz that no longer exists.
            QuizTotal = quiz is null
                ? null
                : quiz.Questions.Sum(question => question.Points),

            Passed = held.Passed,

            OnFail = held.Passed == false
                ? quiz?.OnFail ?? gate?.Criteria?.OnFail
                : null,
        };
    }
}
